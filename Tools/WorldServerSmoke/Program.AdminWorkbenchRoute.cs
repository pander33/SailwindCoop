using System;
using System.IO;
using System.Linq;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestAdminWorkbenchPacketAuthority(string root)
    {
        var config = new ServerConfig { WorldId="admin-workbench-wire", Port=0, UseRealStarterWorld=false, ShareMods=false, AdminToken="legacy-only" };
        var admin = IdentityCrypto.GenerateIdentity();
        var guest = IdentityCrypto.GenerateIdentity();
        var observer = IdentityCrypto.GenerateIdentity();
        var tester = IdentityCrypto.GenerateIdentity();
        var old = IdentityCrypto.GenerateIdentity();
        config.AdminIds.Add(admin.PlayerId.ToString("N"));
        config.AdminIds.Add(old.PlayerId.ToString("N"));
        config.AdminWorkbenchObserverIds.Add(observer.PlayerId.ToString("N"));
        config.AdminWorkbenchTesterIds.Add(tester.PlayerId.ToString("N"));
        var transport = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(root,config.WorldId),transport,config);
        void Join(uint sid, ClientIdentity identity, bool workbench)
        {
            AuthenticateModClient(host,transport,sid,identity,"player-"+sid,Array.Empty<ModRegistrationRecord>(),out bool rejected,
                coreFeatures: HelloExtClientFeatures.CargoStorageAge,
                configureSignedHello:(hello,offer)=> {
                    Assert(offer.AdminWorkbenchV1 && offer.StampedBoatState,"server offers both capabilities in challenge");
                    hello.StampedBoatState = offer.StampedBoatState;
                    hello.AdminWorkbenchV1 = workbench;
                });
            Assert(!rejected && host.SessionsByIdInternal[sid].SupportsAdminWorkbenchV1 == workbench, "feature only when the client echoes it");
            Assert(host.SessionsByIdInternal[sid].Routing.SupportsStampedBoatState, "boat route capability is preserved independently of AWB1 support");
            Assert(transport.Sent.Where(p=>p.SessionId==sid).Select(p=>p.Msg).OfType<HelloExtAckMsg>().Last().AdminWorkbenchV1==workbench,
                "mode-one grant is negotiated and old clients never receive the extension");
        }
        Join(70,admin,true);
        Join(71,guest,true);
        Join(72,observer,true);
        Join(73,tester,true);
        Join(74,old,false);
        AdminWorkbenchReply Send(uint sid, AdminWorkbenchRequest request)
        {
            transport.Sent.Clear();
            if(request.RequestId==Guid.Empty) request.RequestId=Guid.NewGuid();
            SendModWireMsg(host,sid,AdminWorkbenchWire.PackRequest(request));
            var packets=transport.Sent.Where(p=>p.Msg is WorldAdminEnvelopeMsg m && m.SubType==AdminWorkbenchWire.ReplySubtype).ToArray();
            if(packets.Length==0) return null;
            Assert(packets.Length==1 && packets[0].SessionId==sid && packets[0].Method==DeliveryMethod.ReliableOrdered &&
                packets[0].Channel==PeerExt.InteractiveChannel,"workbench reply is private and reliable");
            Assert(AdminWorkbenchWire.TryReadReply((WorldAdminEnvelopeMsg)packets[0].Msg,out var reply),"valid typed reply");
            return reply;
        }
        AdminWorkbenchReply Grant(uint sid) => Send(sid,new AdminWorkbenchRequest {Phase=AdminWorkbenchPhase.Discover});
        var guestGrant=Grant(71);
        Assert(guestGrant!=null && guestGrant.Code==AdminWorkbenchCode.Denied && guestGrant.Actions.Length==0,"ordinary guest receives no admin data");
        // Host has a legacy shared token, but the distinct typed route never reads it.
        Assert(host.Identity.IsAdmin(guest.PlayerId,host.SessionsByIdInternal[71].IdentityPubKeyHex,"legacy-only"), "fixture token authorizes legacy admin");
        host.SessionsByIdInternal[71].Endpoint="inproc:forged-label";
        Assert(Grant(71).Code==AdminWorkbenchCode.Denied,"inproc-looking label is not an owner grant");
        host.SessionsByIdInternal[71].Endpoint="127.0.0.1:5000";
        Assert(Grant(71).Code==AdminWorkbenchCode.Denied,"loopback, including relay-shaped endpoint, is not admin proof");
        Assert(Grant(74)==null,"old clients cannot enter typed route without a negotiated extension");
        var grant=Grant(70);
        Assert(grant.Role==AdminWorkbenchRole.Operator && grant.Actions.Contains("workbench.audit"),"authenticated operator receives own allowed capabilities");
        Assert(!grant.IsLab && grant.Actions.Contains(AdminSpawnWire.Spawn),"operator creates items in an ordinary world");
        Assert(grant.Actions.Contains(AdminGiveVesselWire.GiveAction) && grant.Actions.Contains(AdminGiveVesselWire.CatalogAction),"LIVE operator can select a qualified gift hull");
        Assert(!grant.Actions.Contains("vessels.spawn"),"legacy LAB vessel spawn remains separately fenced");
        var observerGrant=Grant(72);
        Assert(observerGrant.Role==AdminWorkbenchRole.Observer && !observerGrant.Actions.Contains("workbench.audit"),"observer role does not leak operator-only actions");
        Assert(!observerGrant.Actions.Contains(AdminSpawnWire.Spawn) && observerGrant.Actions.Contains(AdminSpawnWire.List),"observer only reads the spawn catalog");
        Assert(!observerGrant.Actions.Contains(AdminGiveVesselWire.GiveAction),"observer cannot give a boat");
        var testerGrant=Grant(73);
        Assert(testerGrant.Role==AdminWorkbenchRole.Tester && !testerGrant.IsLab && !testerGrant.Actions.Contains("workbench.audit"),"tester is not a live operator");
        Assert(!testerGrant.Actions.Contains(AdminSpawnWire.Spawn),"tester cannot create items in an ordinary world");
        Assert(!testerGrant.Actions.Contains(AdminGiveVesselWire.GiveAction),"tester cannot give a LIVE boat");
        AdminWorkbenchReply Audit(uint sid) => Send(sid,new AdminWorkbenchRequest {Phase=AdminWorkbenchPhase.Query,
            RunId=grant.RunId,ActionId="workbench.audit" });
        ulong before=host.Database.LastOperationId;
        Assert(Audit(70).Code==AdminWorkbenchCode.Ok && host.Database.LastOperationId==before,"read-only audit has no world mutation");
        Assert(Audit(71).Code==AdminWorkbenchCode.Denied && Audit(72).Code==AdminWorkbenchCode.Denied,"guessed action denied for lower role");
        host.Identity.RevokeAdmin(admin.PlayerId.ToString("N"));
        Assert(Audit(70).Code==AdminWorkbenchCode.Denied && Grant(70).Actions.Length==0,"revocation closes typed requests before next client refresh");
        host.Identity.GrantAdmin(admin.PlayerId.ToString("N"));
        Assert(Grant(70).Role==AdminWorkbenchRole.Operator,"reauthorization refresh is explicit");
        // Direct forged reply never reaches legacy admin command parsing.
        transport.Sent.Clear();
        SendModWireMsg(host,70,AdminWorkbenchWire.PackReply(new AdminWorkbenchReply(AdminWorkbenchCode.Ok) {
            RequestId=Guid.NewGuid(),RunId=grant.RunId,Role=AdminWorkbenchRole.Owner }));
        Assert(!transport.Sent.Any(p=>p.Msg is WorldAdminEnvelopeMsg),"server-only reply injection is ignored");
    }

    private static void TestAdminWorkbenchDurableFence(string root)
    {
        var plain=DedicatedWorldProfile.RequiredFeatures;
        var feature=DurableWorldFeatures.AdminWorkbenchV1;
        var all=plain|DurableWorldLayout.Promotable;
        Assert(DurableWorldLayout.Decode(DurableWorldLayout.Encode(all))==all && DedicatedWorldProfile.IsPlayableLayout(all),
            "all playable optional features still fit the verified marker");
        WalRecord NewRecord(byte sub) => new WalRecord { OpKind=(ushort)WalOpKind.CrewMutation, Facts=new byte[]{11,sub}, UtcMs=1 };
        Assert(new byte[]{60,61}.All(sub=>WalJournal.RequiredFeatureFor(NewRecord(sub))==feature) &&
            WalJournal.RequiredFeatureFor(NewRecord(62)) == (feature|DurableWorldFeatures.AdminQuarantineV1) &&
            WalJournal.RequiredFeatureFor(NewRecord(59))==DurableWorldFeatures.None, "only new admin subops need the fence");
        var wrongKind = NewRecord(62); wrongKind.OpKind = (ushort)WalOpKind.ItemCreate;
        Assert(WalJournal.RequiredFeatureFor(wrongKind)==DurableWorldFeatures.None, "other WAL kinds keep their own facts contract");
        string world=NewPlayableWorld(root,"workbench-marker");
        using(var host=M5OrdinaryStartup(world).Open(new NullTransport()))
        {
            ulong op=host.Wal.LastOperationId;
            bool refused=false;
            try { host.Wal.Append(NewRecord(60)); } catch(InvalidOperationException) { refused=true; }
            Assert(refused && host.Wal.LastOperationId==op && !host.RequiresStorageRecovery && DiskMarker(world)==plain,
                "unfenced admin mutation fails before append without latching recovery");
            host.Checkpoints.FenceOptionalFeature(host.Database,feature);
            Assert(DiskMarker(world)==(plain|feature) && host.Database.RequiredDurableFeatures==(plain|feature),"feature marker elected first");
            host.SimulateCrashDispose();
        }
        using(var host=M5OrdinaryStartup(world).Open(new NullTransport()))
        {
            Assert(host.Database.RequiredDurableFeatures==plain && DiskMarker(world)==(plain|feature),"marker-only crash leaves checkpoint playable and downgrade fenced");
            host.Checkpoints.FenceOptionalFeature(host.Database,feature);
            host.ExecuteAdminCommand("save");
            host.SimulateCrashDispose();
        }
        Assert(CheckpointWriter.TryLoadLatestValidReadOnly(world,out var db,out _,out var m) && db.RequiredDurableFeatures==(plain|feature)
            && m.RequiredDurableFeatures==(plain|feature),"checkpoint persists elected feature");
        string portable = Path.Combine(root,"workbench-portable.json");
        AssertLayoutRefused(()=>SailwindCoop.Server.PortableWorldTransferCli.WriteWorldOnly(world,portable,new ServerConfig {WorldId=db.WorldId}));
        Assert(!File.Exists(portable),"portable projection cannot silently discard provenance or durable receipts");
        // Inject an unmarked extension into a synthetic world to simulate a damaged/removed physical fence.
        string unmarked=NewPlayableWorld(root,"workbench-unmarked");
        CheckpointWriter.TryLoadLatestValidReadOnly(unmarked,out _,out _,out var cut);
        using(var wal=new WalJournal(unmarked))
        {
            wal.OpenAndScan(cut.LastOperationId,out _);
            wal.BindDurableCommandGate(()=>true,()=>plain|feature);
            wal.Append(NewRecord(61));
        }
        var before=M4FileSnapshot(Path.Combine(unmarked,"operations"));
        AssertLayoutRefused(()=>{using var host=M5OrdinaryStartup(unmarked).Open(new NullTransport());});
        AssertLayoutRefused(()=>WalJournal.ScanReadOnly(unmarked,0,out _));
        AssertLayoutRefused(()=>WalJournal.ScanReadOnlyForTransfer(unmarked,cut.LastOperationId));
        Assert(M4SameFiles(Path.Combine(unmarked,"operations"),before),"missing marker rejection preserves all journal files");
    }

    private static void TestAdminWorkbenchOldReader(string root, string old)
    {
        string control=NewPlayableWorld(root,"workbench-old-reader-control");
        Assert(RunOldServer(old,out string output,SmokeBoot(control))==0,"old reader still opens ordinary world: "+output);
        foreach (bool checkpoint in new[]{false,true})
        {
            string world=NewPlayableWorld(root,"workbench-old-reader-"+checkpoint);
            using(var host=M5OrdinaryStartup(world).Open(new NullTransport()))
            {
                host.Checkpoints.FenceOptionalFeature(host.Database,DurableWorldFeatures.AdminWorkbenchV1);
                if(checkpoint) host.ExecuteAdminCommand("save");
                host.SimulateCrashDispose();
            }
            var before=M4FileSnapshot(world);
            string export=Path.Combine(root,"workbench-old-export-"+checkpoint+".json");
            foreach(var command in new[]{SmokeBoot(world),new[]{"--inspect-world-json",world,"--no-pause"},
                new[]{"--export-transfer",export,"--world-only","--world",world,"--no-pause"}})
            {
                Assert(RunOldServer(old,out output,command)!=0,"old reader must reject promoted world: "+output);
                Assert(ChangedFiles(world,before)=="","old reader refusal must not change any world file");
            }
            Assert(!File.Exists(export),"old reader did not export a promoted world");
        }
    }
}
