using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using SailwindCoop.Net;
using SailwindCoop.Server;
using SailwindCoop.WorldServer;
using UnityEngine;
using LiteNetLib;

internal static partial class Program
{
    // Use the real certified one-launch server, signed joins and actual UDP workbench
    // packets, not direct calls to the handlers on fabricated playing sessions.
    private static void TestAdminQuarantineLabUdp(string root)
    {
        string parent = Path.Combine(root, "lab-quarantine-udp");
        Directory.CreateDirectory(parent);
        string ownerKey = M4LocalOwner(parent, out Guid ownerId);
        var ownerIdentity = IdentityCrypto.LoadOrCreateKeyFile(ownerKey);
        var guestIdentity = IdentityCrypto.GenerateIdentity();
        var legacyIdentity = IdentityCrypto.GenerateIdentity();
        int port;
        using (var socket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            port = ((IPEndPoint)socket.Client.LocalEndPoint).Port;
        var proof = AdminLabProvision.CreateFresh(parent, ownerId, port, new[]{guestIdentity.PlayerId, legacyIdentity.PlayerId});
        DedicatedServerApp.ResolveStartupConfig(new ServerCliOptions { WorldArg=proof.Directory, BaseDir=parent, LabProvision=proof },
            out var config, out var configDir, out var worldDir, out _);
        var startup = PlayableWorldStartup.PrepareDedicated(config, configDir, worldDir, true, null);
        using var tx = new LiteNetLibWorldTransport(10,10000);
        Assert(tx.StartAdminLabLoopback(port,3),"LAB transport");
        var clients = new List<TestUdpClient>();
        using(var host = startup.Open(tx,proof))
        {
            var db = host.Database;
            var pos = EconomyEngine.MerchantAnchor(0);
            Assert(AdminLabFence.IsLab(db), "certified genesis");
            // Returning-player fixture, avoiding unrelated first spawn UI. Every actual
            // transport/session/grant/pose/operation below is admitted by the real server.
            foreach (var identity in new[]{ownerIdentity,guestIdentity,legacyIdentity})
            {
                var p = host.Economy.EnsurePlayerCreated(identity.PlayerId,"Test sailor","",1000L);
                p.HasCompletedInitialSpawn=true;p.SupportKind=SupportAnchorKind.Shore;p.SupportPos=pos;
            }
            TestUdpClient New(ClientIdentity identity, bool qualified=true)
            {
                var c = new TestUdpClient(identity) { PendingAdminWorkbench=true, PendingAdminQuarantine=qualified,
                    SupportsInteractiveSpawn=true,PendingCompleteNativeConsumption=true,PendingDeckCharts=true,
                    PendingGameBuild="1.0.4", PendingCaulkCatalogDigest=NativeCaulkCatalog.ContractDigest,
                    PendingCoreFeatures=ScopedTestFeatures|HelloExtClientFeatures.DedicatedCaulkV1|
                    HelloExtClientFeatures.NativeConsumptionV1|HelloExtClientFeatures.AtomicNativeWaterV1|
                    HelloExtClientFeatures.ExactMoneyOffers|HelloExtClientFeatures.HandTransfersV1|HelloExtClientFeatures.ScopedItemStreamsV1 };
                clients.Add(c);return c;
            }
            void Wait(Func<bool> done,string reason)
            {
                try { PumpUntilAll(done,7000,host,clients.ToArray()); }
                catch(Exception e) { throw new Exception("Certified LAB UDP: "+reason+" / "+string.Join(" | ",clients.Select(c=>c.LastRejectReason+":"+c.LastRejectDetail)),e); }
            }
            BubbleControlEnvelopeMsg[] Events(TestUdpClient c,ScopedAuthorityOp op)=>c.ReceivedAll.OfType<BubbleControlEnvelopeMsg>().Where(e=>e.SubType==(ushort)op).ToArray();
            void Connect(TestUdpClient c,string name)
            {
                c.Connect(port,proof.WorldId,name);
                Wait(()=>c.Peer?.ConnectionState==ConnectionState.Connected,name+" socket");
                c.SendHello(proof.WorldId,name,host.Checkpoints.TemplateSha256);
            }
            void Join(TestUdpClient c,string name)
            {
                Connect(c,name); Wait(()=>c.BootstrapEnds==1&&Events(c,ScopedAuthorityOp.JoinBegin).Length==1,name+" bootstrap");
                var caps=c.ReceivedAll.OfType<HelloExtAckMsg>().Where(a=>a.Mode==1).Single();
                Assert(caps.AdminQuarantineV1&&caps.AdminWorkbenchV1,"negotiated combined capability");
                Assert(ScopedAuthorityWire.TryKey(Events(c,ScopedAuthorityOp.JoinBegin).Single(),out var key),"scoped join key");
                c.Send(new ClientBootstrapReadyMsg { SessionId=key.Session,SceneLoadOk=true,AppliedBaselineTick=key.Tick });
                Wait(()=>c.CatchUpBarriers==3&&Events(c,ScopedAuthorityOp.JoinFence).Length==1,name+" join fence");
                Assert(ScopedAuthorityWire.TryFence(Events(c,ScopedAuthorityOp.JoinFence).Single(),out var fence)&&fence.Key.Equals(key),"verified scoped fence");
                c.Send(ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied,fence));
                Wait(()=>Events(c,ScopedAuthorityOp.LiveGranted).Length>0,name+" playing");
            }
            void Pose(TestUdpClient c)
            {
                var old=host.Sessions.ByNetId[c.AssignedNetId].MirrorPoseAt;
                c.Send(new PlayerStateMsg { NetId=c.AssignedNetId,Frame=CoordFrame.World,Pos=pos,Rot=Quaternion.identity });
                Wait(()=>host.Sessions.ByNetId.TryGetValue(c.AssignedNetId,out var p)&&p.HasMirrorPose&&p.Routing.BubbleId!=0&&p.MirrorPoseAt>old,"fresh accepted shore pose");
            }
            void CheckHiddenBootstrap(TestUdpClient c,uint id,uint revision)
            {
                var begin=c.ReceivedAll.OfType<JoinBootstrapBeginMsg>().Single();
                var chunks=c.ReceivedAll.OfType<JoinBootstrapChunkMsg>().Where(x=>x.SessionId==begin.SessionId).OrderBy(x=>x.ChunkIndex).ToArray();
                var packed=chunks.SelectMany(x=>x.Data).ToArray();
                Assert(chunks.Length==begin.ChunkCount&&packed.Length==begin.TotalBytes,"received complete private baseline");
                var boot=JoinBootstrapCodec.Decode(SailwindCoop.Sync.SaveCompression.Unpack(packed,begin.RawBytes));
                var floor=boot.Items.Single(x=>x.ItemId==id);
                Assert(floor.Placement==ItemPlacementKind.Tombstone&&floor.TombstoneReason==AdminQuarantineVault.Hidden&&
                    floor.ItemRevision==revision&&floor.PrefabIndex==0&&floor.OwnerPlayerId==Guid.Empty,"late join receives only hidden floor, not payload");
            }
            AdminWorkbenchReply Request(TestUdpClient c,AdminWorkbenchRequest req)
            {
                // Do not retry a write when the bounded workbench traffic budget is exhausted.
                var session=host.Sessions.ByNetId[c.AssignedNetId];
                if(session.AdminWorkbenchBudgetCount>=11)
                    Wait(()=>host.ClockMs-session.AdminWorkbenchBudgetAtMs>=1000,"workbench traffic budget");
                req.RequestId=Guid.NewGuid();
                c.Send(AdminWorkbenchWire.PackRequest(req));
                AdminWorkbenchReply reply=null;
                Wait(()=>c.ReceivedAll.OfType<WorldAdminEnvelopeMsg>().Any(m=>AdminWorkbenchWire.TryReadReply(m,out reply)&&reply.RequestId==req.RequestId),"reply "+req.ActionId+"/"+req.Phase);
                return reply;
            }
            AdminWorkbenchReply Discover(TestUdpClient c)=>Request(c,new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Discover});
            void Code(AdminWorkbenchReply r,AdminWorkbenchCode expected,string step) =>
                Assert(r.Code==expected,step+" expected "+expected+" got "+r.Code+": "+r.Message+" / "+string.Join(",", db.Sidecars.Keys));
            AdminWorkbenchReply Mutate(TestUdpClient c,Guid run,string action,byte[] payload,out Guid op)
            {
                var req = new AdminWorkbenchRequest { RunId=run,OperationId=AdminWorkbenchWire.NewOperationId(run),Phase=AdminWorkbenchPhase.Prepare,ActionId=action,Payload=payload };
                var preview=Request(c,req);Code(preview,AdminWorkbenchCode.Prepared,"preview "+action);
                req.Phase=AdminWorkbenchPhase.Apply;req.PreviewId=preview.PreviewId;req.Payload=Array.Empty<byte>();
                op=req.OperationId; var result=Request(c,req);Code(result,AdminWorkbenchCode.Applied,"apply "+action);
                return result;
            }
            void Leave(TestUdpClient c)
            {
                uint net=c.AssignedNetId;
                c.Peer.Disconnect();
                Wait(()=>!host.Sessions.ByNetId.ContainsKey(net),"old connection leaves");
                clients.Remove(c); c.Dispose();
            }
            bool Projection(TestUdpClient c,uint id,bool hidden,uint revision)=>c.ReceivedAll.OfType<WorldAdminEnvelopeMsg>().Any(
                m=>AdminQuarantineWire.ReadProjection(m,out var p)&&p.Id==id&&p.Hidden==hidden&&p.Revision==revision);
            var owner=New(ownerIdentity);var guest=New(guestIdentity);
            try {
                Join(owner,"Owner");Join(guest,"Guest");Pose(owner);Pose(guest);
                var grant=Discover(owner);Code(grant,AdminWorkbenchCode.Ok,"owner discovery");
                Assert(grant.IsLab&&grant.Actions.Contains(AdminSpawnWire.Spawn)&&grant.Actions.Contains(AdminQuarantineWire.Hide)&&grant.Actions.Contains(AdminQuarantineWire.Restore),"certified LAB grant");
                Code(Discover(guest),AdminWorkbenchCode.Denied,"non-admin guest");
                // LAB moderation must not offer a persistent ACL mutation incompatible
                // with the signed one-launch admission proof, even for an invited guest.
                var moderationTarget=AdminRosterWire.ReadTarget(AdminRosterWire.EncodeTarget(guestIdentity.PlayerId));
                string aclPath=host.Config.ResolveSavePath(worldDir);
                byte[] originalAcl=File.ReadAllBytes(aclPath);
                foreach(string action in new[]{"players.ban","players.unban"})
                {
                    var direct=host.AdminRosterPrepare(action,moderationTarget,Guid.NewGuid());
                    Assert(direct.Preview.Blocked.Any(x=>x.Contains("LAB admission is immutable")),
                        "LAB "+action+" must refuse at preview, not offer an impossible Apply");
                    // Even direct callers cannot apply a stale/nonblocked roster plan.
                    direct.Preview.Blocked=Array.Empty<string>();
                    var applied=host.AdminRosterApply(direct);
                    Assert(!applied.Applied&&applied.Error.Contains("LAB admission is immutable"),"LAB apply also refuses "+action);
                    Assert(!grant.Actions.Contains(action),"certified LAB must not advertise "+action);
                    var forbidden=Request(owner,new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Prepare,
                        ActionId=action,RunId=grant.RunId,OperationId=AdminWorkbenchWire.NewOperationId(grant.RunId),
                        Payload=AdminRosterWire.EncodeTarget(guestIdentity.PlayerId)});
                    Code(forbidden,AdminWorkbenchCode.Unsupported,"certified LAB typed "+action);
                    Assert(host.ExecuteAdminCommand(action.Substring(8)+" "+guestIdentity.PlayerId.ToString("N"))
                        .Contains("LAB admission is immutable"),"legacy LAB "+action+" cannot edit admission");
                }
                Assert(grant.Actions.Contains("players.kick")&&!host.IsDraining&&proof.MatchesConfig(host.Config)&&
                    host.Config.BlacklistIds.Count==0&&!host.Identity.IsBanned(guestIdentity.PlayerId)&&
                    File.ReadAllBytes(aclPath).SequenceEqual(originalAcl)&&host.Sessions.ByNetId.ContainsKey(guest.AssignedNetId),
                    "blocked typed/legacy ACL requests preserve signed guest, config bytes and LAB health");
                Assert(Discover(owner).IsLab,"still certified after refused moderation");
                var run=grant.RunId;
                var list=Request(owner,new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Query,RunId=run,ActionId=AdminSpawnWire.List,Payload=AdminSpawnWire.EncodeList("oakum",0,true)});
                Code(list,AdminWorkbenchCode.Ok,"catalog");
                Assert(AdminSpawnWire.TryReadListReply(list.Payload,out int total,out var rows)&&total==1&&rows.Single().NativeId==NativeCaulkCatalog.OakumPrefab,"qualified Oakum: "+total+" "+string.Join(",",rows?.Select(x=>x.Key+":"+x.BlockedReason)??Array.Empty<string>()));
                var spawn=Mutate(owner,run,AdminSpawnWire.Spawn,AdminSpawnWire.EncodeSpawn(new AdminSpawnInput{Key=rows.Single().Key,Count=1,Owner=AdminSpawnOwner.Personal}),out Guid spawnOp);
                Assert(AdminSpawnWire.TryReadIds(spawn.Payload,out var ids)&&ids.Length==1,"spawn receipt");
                uint id=ids.Single();var before=db.Items[id].Clone();
                Assert(before.OwnerPlayerId==ownerId&&before.PrefabIndex==NativeCaulkCatalog.OakumPrefab&&before.Health==0&&before.Amount==200,"measured Oakum H0/A200");
                Assert(AdminSpawnLedger.TryGetProvenance(db,id,out var origin)&&origin.OperationId==spawnOp&&origin.Actor==ownerId,"A2 durable origin");
                byte[] Target(bool restore)
                {
                    var r=db.Items[id];return AdminQuarantineWire.TargetBytes(new AdminQuarantineWire.Target(id,r.ItemRevision,r.LifecycleRevision,restore));
                }
                // A4's unrelated canonical receipt must not make an otherwise supported
                // shore item impossible to hide, nor make a subsequent restore impossible.
                var unrelated=db.Vessels.Values.First(v=>!v.IsStored&&v.ActiveYardVisitId==Guid.Empty);
                uint oldGeneration=unrelated.Generation;
                Mutate(owner,run,"vessels.repair",AdminRosterWire.EncodeTarget(unrelated.VesselId,oldGeneration),out _);
                Assert(unrelated.Generation==oldGeneration+1&&db.Sidecars.ContainsKey("world_admin_receipts"),"A4 repair really committed an unrelated receipt");
                Pose(owner);
                Mutate(owner,run,AdminQuarantineWire.Hide,Target(false),out Guid hiddenOp);
                uint hiddenRevision=db.Items[id].ItemRevision;
                Wait(()=>Projection(owner,id,true,hiddenRevision)&&Projection(guest,id,true,hiddenRevision),"both clients get live hide");
                Assert(AdminQuarantineVault.Contains(db,id)&&AdminQuarantineVault.TryReceipt(db,hiddenOp,out var proofReceipt)&&proofReceipt.Actor==ownerId,"durable hidden item");
                ulong resetCut=db.LastOperationId;
                uint liveOwner=owner.AssignedNetId;
                string reset=host.ExecuteAdminCommand("reset-player "+ownerId.ToString("N"));
                Assert(reset.Contains("quarantined")&&reset.Contains("Restore")&&
                    host.Sessions.ByNetId.ContainsKey(liveOwner)&&db.Players.ContainsKey(ownerId)&&
                    db.LastOperationId==resetCut&&AdminQuarantineVault.Contains(db,id),
                    "legacy reset must refuse before disconnect or mutation while the certified LAB vault is active: "+reset);
                Mutate(owner,run,"vessels.drain",AdminRosterWire.EncodeTarget(unrelated.VesselId,unrelated.Generation),out _);
                Assert(unrelated.Generation==oldGeneration+2&&AdminQuarantineVault.Contains(db,id),"A4 drain while A3 vault is active");
                // An actually invited old 27-only guest cannot enter while a hidden projection exists.
                var old=New(legacyIdentity,false);Connect(old,"Legacy guest");
                Wait(()=>old.WasDisconnected,"legacy rejected");
                Assert(old.LastRejectReason==RejectReason.ModVersionMismatch&&old.LastRejectDetail.Contains("quarantined")&&old.BootstrapBegins==0,"old client denied before bootstrap");
                clients.Remove(old);old.Dispose();
                AdminWorkbenchReply PreviewRestore(TestUdpClient c) => Request(c,new AdminWorkbenchRequest{
                    Phase=AdminWorkbenchPhase.Prepare,ActionId=AdminQuarantineWire.Restore,RunId=run,
                    OperationId=AdminWorkbenchWire.NewOperationId(run),Payload=Target(true)});
                Pose(owner);Code(PreviewRestore(owner),AdminWorkbenchCode.Conflict,"old sessions block restore");
                uint oldOwner=owner.AssignedNetId;Leave(owner);owner=New(ownerIdentity);Join(owner,"Owner rejoin");Pose(owner);
                Assert(owner.AssignedNetId!=oldOwner&&Discover(owner).RunId==run,"new owner connection, same server run");
                CheckHiddenBootstrap(owner,id,hiddenRevision);
                Code(PreviewRestore(owner),AdminWorkbenchCode.Conflict,"old guest still blocks restore");
                Leave(guest);guest=New(guestIdentity);Join(guest,"Guest rejoin");CheckHiddenBootstrap(guest,id,hiddenRevision);Pose(guest);Pose(owner);
                var outcome=Mutate(owner,run,AdminQuarantineWire.Restore,Target(true),out Guid restoredOp);
                Assert(AdminQuarantineWire.ReadTarget(outcome.Payload,out var target)&&target.Id==id&&target.Revision==hiddenRevision+1&&!target.Hidden,"same ID restore receipt");
                Wait(()=>Projection(owner,id,false,target.Revision)&&Projection(guest,id,false,target.Revision)&&
                    new[]{owner,guest}.All(c=>c.ReceivedAll.OfType<SpawnObjectMsg>().Any(m=>m.InstanceId==id&&m.Revision==target.Revision&&m.IsBaselineItem)),
                    "both rejoined clients get restore floor and canonical body");
                foreach(var c in new[]{owner,guest})
                {
                    int floor=c.ReceivedAll.FindIndex(m=>m is WorldAdminEnvelopeMsg env&&AdminQuarantineWire.ReadProjection(env,out var t)&&t.Id==id&&!t.Hidden&&t.Revision==target.Revision);
                    int body=c.ReceivedAll.FindIndex(m=>m is SpawnObjectMsg obj&&obj.InstanceId==id&&obj.Revision==target.Revision&&obj.IsBaselineItem);
                    Assert(floor>=0&&body>floor,"release comes before restored baseline body");
                }
                var after=db.Items[id];
                Assert(!AdminQuarantineVault.Contains(db,id)&&after.OwnerPlayerId==before.OwnerPlayerId&&after.LocalPos==before.LocalPos&&after.Amount==before.Amount&&
                    after.Health==before.Health&&after.Placement==before.Placement&&after.ItemRevision==before.ItemRevision+2&&after.LifecycleRevision==before.LifecycleRevision+2,
                    "exact canonical restoration");
                var count=db.Items.Count;
                var status=Request(owner,new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Status,RunId=run,ActionId=AdminQuarantineWire.Restore,OperationId=restoredOp});
                Code(status,AdminWorkbenchCode.Applied,"retry exact status");Assert(db.Items.Count==count&&db.Items[id].ItemRevision==after.ItemRevision,"receipt check does not duplicate");
                var required=db.RequiredDurableFeatures;
                Assert(AdminLabFence.IsLab(required)&&(required&AdminQuarantineVault.Features)==AdminQuarantineVault.Features&&
                    DurableWorldLayout.Decode(CheckpointWriter.ReadVerifiedDurableCommandMarker(worldDir))==required,
                    "verified physical AWQ and LAB stamps coexist");
                // Move has a separate scoped challenge. Test it through the real
                // signed UDP path with two peers, not merely the headless reducer.
                Assert(grant.Actions.Contains(AdminObjectEditWire.Move)&&grant.Actions.Contains(AdminObjectEditWire.Surface),"LAB editor capability");
                Pose(owner);Mutate(owner,run,AdminQuarantineWire.Hide,Target(false),out _);
                uint secondFloor=db.Items[id].ItemRevision;
                Leave(guest);Leave(owner);owner=New(ownerIdentity);Join(owner,"Owner for moved restore");Pose(owner);
                guest=New(guestIdentity);Join(guest,"Guest for moved restore");Pose(guest);Pose(owner);
                CheckHiddenBootstrap(owner,id,secondFloor);CheckHiddenBootstrap(guest,id,secondFloor);
                var inspection=Request(owner,new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Query,ActionId=AdminObjectEditWire.Inspect,RunId=run,Payload=BitConverter.GetBytes(id)});
                Code(inspection,AdminWorkbenchCode.Ok,"typed editor selection");
                Assert(AdminObjectEditWire.Read(inspection.Payload,out var selected)&&selected.Hidden&&selected.Target.LeaderNetId==owner.AssignedNetId,"editor must be current authority");
                var moved=selected.Position+new Vector3(1.25f,0,0);
                var newPose=new AdminObjectEditWire.Pose(selected.Target,moved,selected.Rotation,true);
                AdminWorkbenchRequest Move()=>new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Prepare,ActionId=AdminObjectEditWire.Move,RunId=run,
                    OperationId=AdminWorkbenchWire.NewOperationId(run),Payload=AdminObjectEditWire.Encode(newPose)};
                var bare=Move();var barePreview=Request(owner,bare);Code(barePreview,AdminWorkbenchCode.Prepared,"bare move preview");
                bare.Phase=AdminWorkbenchPhase.Apply;bare.PreviewId=barePreview.PreviewId;bare.Payload=Array.Empty<byte>();
                Code(Request(owner,bare),AdminWorkbenchCode.Conflict,"bare signed Apply cannot move item");
                Assert(AdminQuarantineVault.Contains(db,id),"bare move changed hidden item");
                var move=Move();var movePreview=Request(owner,move);Code(movePreview,AdminWorkbenchCode.Prepared,"fresh move preview");
                Assert(AdminObjectEditWire.ReadChallenge(movePreview.Payload,out var ch)&&ch.Operation==move.OperationId&&ch.Run==run&&AdminObjectEditWire.Encode(ch.Pose).SequenceEqual(move.Payload),"exact frozen move challenge");
                AdminWorkbenchRequest Proof(AdminObjectEditWire.Challenge c)=>new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Query,ActionId=AdminObjectEditWire.Surface,RunId=run,
                    Payload=AdminObjectEditWire.EncodeProof(new AdminObjectEditWire.SurfaceProof(c,1,moved-Vector3.up*.3f,Vector3.up))};
                Code(Request(guest,Proof(ch)),AdminWorkbenchCode.Denied,"wrong signed peer cannot prove support");
                Code(Request(owner,Proof(new AdminObjectEditWire.Challenge(newPose,run,move.OperationId,Guid.NewGuid()))),AdminWorkbenchCode.Conflict,"forged surface nonce");
                Code(Request(owner,Proof(ch)),AdminWorkbenchCode.Ok,"current signed leader's support evidence");
                Code(Request(owner,Proof(ch)),AdminWorkbenchCode.Conflict,"proof is one-use");
                move.Phase=AdminWorkbenchPhase.Apply;move.PreviewId=movePreview.PreviewId;move.Payload=Array.Empty<byte>();
                var movedReceipt=Request(owner,move);Code(movedReceipt,AdminWorkbenchCode.Applied,"restore same ID at witnessed pose");
                Assert(db.Items[id].LocalPos.Equals(moved)&&db.Items[id].ItemRevision==secondFloor+1&&!AdminQuarantineVault.Contains(db,id),"canonical moved restore");
                Wait(()=>new[]{owner,guest}.All(c=>Projection(c,id,false,secondFloor+1)&&c.ReceivedAll.OfType<SpawnObjectMsg>().Any(m=>m.InstanceId==id&&m.Revision==secondFloor+1&&m.IsBaselineItem&&m.Pos.Equals(moved))),"moved floor and pose on both peers");
                Code(Request(owner,new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Status,RunId=run,OperationId=spawnOp,ActionId=AdminObjectEditWire.Duplicate}),AdminWorkbenchCode.Conflict,"ordinary spawn cannot become duplicate receipt");
                Pose(owner);var liveSelection=Request(owner,new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Query,ActionId=AdminObjectEditWire.Inspect,RunId=run,Payload=BitConverter.GetBytes(id)});
                Code(liveSelection,AdminWorkbenchCode.Ok,"live duplicate source inspection");
                Assert(AdminObjectEditWire.Read(liveSelection.Payload,out var liveSource)&&!liveSource.Hidden,"duplicate source exact visible item");
                var duplicate=Mutate(owner,run,AdminObjectEditWire.Duplicate,liveSource.Target.Encode(),out var duplicateOp);
                Assert(AdminSpawnWire.TryReadIds(duplicate.Payload,out var freshIds)&&freshIds.Length==1&&freshIds[0]!=id&&db.Items[freshIds[0]].Amount==200,"signed duplicate uses fresh factory state");
                Code(Request(owner,new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Status,RunId=run,OperationId=duplicateOp,ActionId=AdminObjectEditWire.Duplicate}),AdminWorkbenchCode.Applied,"same-run exact duplicate receipt");
                // Kick is session-only and remains available to the certified owner.
                uint kickedNet=guest.AssignedNetId;
                Mutate(owner,run,"players.kick",AdminRosterWire.EncodeTarget(guestIdentity.PlayerId),out _);
                Wait(()=>guest.WasDisconnected&&!host.Sessions.ByNetId.ContainsKey(kickedNet),"LAB session-only kick");
                Assert(!host.IsDraining&&proof.MatchesConfig(host.Config)&&!host.Identity.IsBanned(guestIdentity.PlayerId)&&
                    File.ReadAllBytes(aclPath).SequenceEqual(originalAcl),"kick preserves immutable admission and config");
                clients.Remove(guest);guest.Dispose();guest=New(guestIdentity);Join(guest,"Guest after kick");
                Assert(Discover(owner).IsLab,"kicked invited identity may rejoin same certified LAB");
                Leave(guest);Leave(owner);
            }
            finally { foreach(var client in clients.ToArray())client.Dispose(); clients.Clear(); }
        }
        // Public stopped-pack route must refuse even after the only quarantined item was restored.
        string packParent=Path.Combine(parent,"pack-output");Directory.CreateDirectory(packParent);
        using var output=new StringWriter();using var errors=new StringWriter();
        Assert(StoppedWorldPackCli.Run(new[]{"--world-pack","plan-dedicated","--source",worldDir,"--under",packParent,"--owner-key",ownerKey},output,errors)!=0&&
            !Directory.EnumerateFileSystemEntries(packParent).Any(),"LAB cannot escape through a stopped World Pack");
    }
}
