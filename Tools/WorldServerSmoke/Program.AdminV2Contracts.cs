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
        var receipt=new AdminWorkbenchReply(AdminWorkbenchCode.Applied,"Confirmed",new byte[]{7});
        Assert(!c.TryResolvePending(grant.RunId,operation,other,"test.native",2,receipt), "old connection cannot resolve receipt");
        other.SessionId = actor.SessionId;
        Assert(!c.TryResolvePending(grant.RunId,operation,other,"test.native",2,receipt), "reused numeric session ID cannot resolve receipt");
        Assert(!c.TryResolvePending(grant.RunId,operation,actor,"other.action",2,receipt),"different action cannot resolve receipt");
        actor.SubscriptionId++;
        Assert(!c.TryResolvePending(grant.RunId,operation,actor,"test.native",2,receipt),"changed route cannot resolve receipt");
        actor.SubscriptionId--;
        Assert(c.TryResolvePending(grant.RunId,operation,actor,"test.native",3,receipt),"confirmed native effect finalizes receipt");
        receipt.Payload[0]=99;
        Assert(!c.TryResolvePending(grant.RunId,operation,actor,"test.native",4,receipt) &&
            Do(Request(AdminWorkbenchPhase.Status)).Payload.SequenceEqual(new byte[]{7}) &&
            Do(apply).Code==AdminWorkbenchCode.Applied && applied==1,"lost ACK receipt is immutable and never re-applies");
        operation=AdminWorkbenchWire.NewOperationId(grant.RunId);
        p=Do(Request(AdminWorkbenchPhase.Prepare));Do(Request(AdminWorkbenchPhase.Apply,p.PreviewId));
        Assert(!c.TryResolvePending(grant.RunId,operation,actor,"test.native",31_000,receipt) &&
            Do(Request(AdminWorkbenchPhase.Status),31_000).Code==AdminWorkbenchCode.Unknown && applied==2,"native receipt timeout is unknown, not success");
    }
}
