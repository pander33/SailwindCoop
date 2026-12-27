using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestAdminWorkbenchContract(string tempRoot)
    {
        var registry = new AdminWorkbenchRegistry();
        int reads = 0, writes = 0;
        registry.AddRead("observe.test", (s, r) => { reads++; return new AdminWorkbenchReply(AdminWorkbenchCode.Ok); });
        registry.AddWrite("test.write", false,
            (s, r) => new AdminWorkbenchPrepared(new AdminWorkbenchReply(AdminWorkbenchCode.Prepared), r.Payload[0]),
            (s, r, state) =>
            {
                Assert((byte)state == r.Payload[0], "apply uses exact frozen intent");
                writes++;
                return new AdminWorkbenchReply(AdminWorkbenchCode.Applied, "Applied.");
            });
        registry.AddWrite("test.lab", true,
            (s, r) => new AdminWorkbenchPrepared(new AdminWorkbenchReply(AdminWorkbenchCode.Prepared)),
            (s, r, state) => new AdminWorkbenchReply(AdminWorkbenchCode.Applied), minRole: AdminWorkbenchRole.Tester);
        var control = new AdminWorkbenchController(registry);
        var a = new WorldClientSession { PlayerId = Guid.NewGuid(), IdentityPubKeyHex = new string('a',64), SessionId = 1u };
        var b = new WorldClientSession { PlayerId = Guid.NewGuid(), IdentityPubKeyHex = new string('b',64), SessionId = 2u };
        var discover = new AdminWorkbenchRequest { RequestId = Guid.NewGuid(), Phase = AdminWorkbenchPhase.Discover };
        AdminWorkbenchReply Run(WorldClientSession s, AdminWorkbenchRole role, AdminWorkbenchRequest r, long now = 0,
            ulong acl = 1, bool lab = false) => control.Handle(s, role, lab, acl, now, r);
        var denied = Run(a, AdminWorkbenchRole.None, discover);
        Assert(denied.Code == AdminWorkbenchCode.Denied && denied.Actions.Length == 0 && reads == 0, "unauthorized grant leaks no action names");
        var grant = Run(a, AdminWorkbenchRole.Operator, discover);
        Assert(grant.Code == AdminWorkbenchCode.Ok && grant.RunId != Guid.Empty &&
            grant.Actions.SequenceEqual(new[]{"observe.test","test.write"}) && !grant.IsLab, "live capability list matches actor allowed actions");
        var observer = Run(a, AdminWorkbenchRole.Observer, discover);
        Assert(observer.Actions.SequenceEqual(new[]{"observe.test"}), "observer cannot write");
        var tester = Run(a, AdminWorkbenchRole.Tester, discover, lab:true);
        Assert(tester.Actions.SequenceEqual(new[]{"observe.test","test.lab"}), "lab tester cannot apply unrestricted operator writes");

        AdminWorkbenchRequest Request(AdminWorkbenchPhase phase, string action, Guid op = default, Guid preview = default,
            byte[] data = null, Guid run = default) => new AdminWorkbenchRequest {
                Phase = phase, RequestId = Guid.NewGuid(), ActionId = action, RunId = run == Guid.Empty ? grant.RunId : run,
                OperationId = op, PreviewId = preview, Payload = data ?? Array.Empty<byte>() };
        Assert(Run(a, AdminWorkbenchRole.None, Request(AdminWorkbenchPhase.Query,"observe.test")).Code == AdminWorkbenchCode.Denied && reads == 0,
            "forged query without privileges cannot invoke handler");
        Assert(Run(a, AdminWorkbenchRole.Observer, Request(AdminWorkbenchPhase.Query,"observe.test")).Code == AdminWorkbenchCode.Ok && reads == 1,
            "read runs only when authorized");
        Guid operation = AdminWorkbenchWire.NewOperationId(grant.RunId);
        var preparedRequest = Request(AdminWorkbenchPhase.Prepare,"test.write",operation,data:new byte[]{42});
        var prepared = Run(a, AdminWorkbenchRole.Operator, preparedRequest);
        Assert(prepared.Code == AdminWorkbenchCode.Prepared && prepared.PreviewId != Guid.Empty && writes == 0, "prepare changes nothing");
        var changed = Request(AdminWorkbenchPhase.Prepare,"test.write",operation,data:new byte[]{45});
        Assert(Run(a, AdminWorkbenchRole.Operator, changed).Code == AdminWorkbenchCode.Conflict, "same operation distinct intent conflicts");
        var apply = Request(AdminWorkbenchPhase.Apply,"test.write",operation,prepared.PreviewId);
        Assert(Run(b, AdminWorkbenchRole.Operator, apply).Code == AdminWorkbenchCode.Conflict && writes == 0, "other actor cannot steal preview");
        var reconnect = new WorldClientSession { PlayerId = a.PlayerId, IdentityPubKeyHex = a.IdentityPubKeyHex, SessionId = 3u };
        Assert(Run(reconnect, AdminWorkbenchRole.Operator, apply).Code == AdminWorkbenchCode.Conflict && writes == 0, "other connection cannot apply preview");
        preparedRequest.Payload[0] = 99;
        Assert(Run(a, AdminWorkbenchRole.Operator, apply).Code == AdminWorkbenchCode.Applied && writes == 1, "apply succeeds once using frozen payload");
        Assert(Run(a, AdminWorkbenchRole.Operator, apply).Code == AdminWorkbenchCode.Applied && writes == 1, "lost ACK exact retry receives receipt only");
        Assert(Run(reconnect, AdminWorkbenchRole.Operator, Request(AdminWorkbenchPhase.Status,"test.write",operation)).Code == AdminWorkbenchCode.Applied &&
            writes == 1, "same actor can ask status after reconnect");

        Guid revokeId = AdminWorkbenchWire.NewOperationId(grant.RunId);
        var revoke = Run(a, AdminWorkbenchRole.Operator, Request(AdminWorkbenchPhase.Prepare,"test.write",revokeId,data:new byte[]{21}));
        var revokedApply = Request(AdminWorkbenchPhase.Apply,"test.write",revokeId,revoke.PreviewId);
        Assert(Run(a, AdminWorkbenchRole.None, revokedApply).Code == AdminWorkbenchCode.Denied && writes == 1, "revocation closes apply");
        Assert(Run(a, AdminWorkbenchRole.Operator, revokedApply, acl:3).Code == AdminWorkbenchCode.Conflict && writes == 1, "deop/reop cannot revive preview");
        var scopedId = AdminWorkbenchWire.NewOperationId(grant.RunId);
        var scoped = Run(a, AdminWorkbenchRole.Operator, Request(AdminWorkbenchPhase.Prepare,"test.write",scopedId,data:new byte[]{2}));
        a.SubscriptionId++;
        Assert(Run(a, AdminWorkbenchRole.Operator, Request(AdminWorkbenchPhase.Apply,"test.write",scopedId,scoped.PreviewId)).Code == AdminWorkbenchCode.Conflict && writes==1,
            "same session with replaced scope cannot reuse a preview");
        var expireId = AdminWorkbenchWire.NewOperationId(grant.RunId);
        var expire = Run(a, AdminWorkbenchRole.Operator, Request(AdminWorkbenchPhase.Prepare,"test.write",expireId,data:new byte[]{8}));
        Assert(Run(a, AdminWorkbenchRole.Operator, Request(AdminWorkbenchPhase.Apply,"test.write",expireId,expire.PreviewId), now:120000).Code == AdminWorkbenchCode.Expired && writes == 1,
            "expired preview cannot apply");
        var restarted = new AdminWorkbenchController(registry);
        Assert(restarted.Handle(a, AdminWorkbenchRole.Operator,false,1,1,apply).Code == AdminWorkbenchCode.Conflict && writes == 1,
            "old run cannot replay apply after restart");
        Assert(restarted.Handle(a, AdminWorkbenchRole.Operator,false,1,1,Request(AdminWorkbenchPhase.Status,"test.write",operation)).Code == AdminWorkbenchCode.Unknown,
            "no durable receipt explicitly unknown after restart");
        Assert(Run(a, AdminWorkbenchRole.Operator, apply, now:700000).Code == AdminWorkbenchCode.Unknown && writes==1,
            "expired receipt never turns old operation ID into a new mutation");
        Assert(Run(a, AdminWorkbenchRole.Operator, Request(AdminWorkbenchPhase.Prepare,"test.write",operation,data:new byte[]{77}), now:700001).Code == AdminWorkbenchCode.Conflict && writes==1,
            "expired receipt still rejects the same operation ID with different intent");
    }

    private static void TestAdminWorkbenchWire()
    {
        var run = Guid.NewGuid();
        var req = new AdminWorkbenchRequest { RequestId = Guid.NewGuid(), OperationId = AdminWorkbenchWire.NewOperationId(run), RunId = run,
            Phase = AdminWorkbenchPhase.Prepare, ActionId = "items.spawn", Payload = new byte[] {1,2,3} };
        var packet = AdminWorkbenchWire.PackRequest(req);
        Assert(AdminWorkbenchWire.TryReadRequest(packet, out var copy) && copy.ActionId == req.ActionId &&
            copy.RequestId == req.RequestId && copy.Payload.SequenceEqual(req.Payload), "admin request roundtrip");
        var reply = new AdminWorkbenchReply(AdminWorkbenchCode.Ok,"Available") { RequestId=req.RequestId,
            RunId = req.RunId, Role = AdminWorkbenchRole.Observer, Actions = new[]{"observe.camera"} };
        var response = AdminWorkbenchWire.PackReply(reply);
        Assert(AdminWorkbenchWire.TryReadReply(response,out var parsed) && parsed.Role==reply.Role && parsed.Actions.SequenceEqual(reply.Actions), "admin reply roundtrip");
        foreach (var original in new [] {packet,response})
        {
            for(int i=0;i<original.Payload.Length;i++)
            {
                var shortMsg = new WorldAdminEnvelopeMsg { SubType=original.SubType, Payload=original.Payload.Take(i).ToArray() };
                Assert(!AdminWorkbenchWire.TryReadRequest(shortMsg, out _) && !AdminWorkbenchWire.TryReadReply(shortMsg, out _), "all truncated inner messages rejected");
            }
            var trailing = new WorldAdminEnvelopeMsg {SubType=original.SubType,Payload=original.Payload.Concat(new byte[]{1}).ToArray()};
            Assert(!AdminWorkbenchWire.TryReadRequest(trailing,out _) && !AdminWorkbenchWire.TryReadReply(trailing,out _), "trailing bytes rejected");
        }
        req.Payload = new byte[AdminWorkbenchWire.MaxPayloadBytes+1];
        bool rejected=false;
        try { AdminWorkbenchWire.PackRequest(req); } catch(InvalidDataException) { rejected=true; }
        Assert(rejected,"oversize inner payload rejected");
    }
}
